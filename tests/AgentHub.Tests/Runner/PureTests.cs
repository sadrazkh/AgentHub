extern alias runner;

using System.Formats.Tar;
using System.Text.Json;
using AgentHub.Core.Workspaces;
using runner::AgentHub.Runner;

namespace AgentHub.Tests.Runner;

public class PureTests
{
    private const string Key = "ahk_0123456789abcdef0123456789abcdef";
    private static readonly RunnerOptions Options = new() { HostWorkspacesDir = "/srv/agenthub/data/workspaces/" };
    private static readonly WorkspaceSpec Spec = new(20001, 1.5, 3072, Key, "http://hub:8080/gw/", false);

    private static string HashOf(WorkspaceSpec spec, RunnerOptions? options = null, string image = "sha256:a") =>
        WorkspaceContainer.Build("sara", spec, options ?? Options, image, 8).Labels![WorkspaceContainer.HashLabel];

    [Theory]
    [InlineData("sara", true)]
    [InlineData("a1", true)]
    [InlineData("ali-reza-2", true)]
    [InlineData("a", false)]
    [InlineData("1ali", false)]
    [InlineData("Sara", false)]
    [InlineData("../etc", false)]
    [InlineData("sara/", false)]
    [InlineData("sara\n", false)]
    [InlineData("sara_b", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("abcdefghijabcdefghijabcdefghija", true)]
    [InlineData("abcdefghijabcdefghijabcdefghijab", false)]
    public void Username_rule(string? value, bool valid) => Assert.Equal(valid, RunnerRules.IsUsername(value));

    [Fact]
    public void Token_must_match_and_an_empty_one_never_does()
    {
        Assert.True(RunnerRules.TokenMatches("secret", "secret"));
        Assert.False(RunnerRules.TokenMatches("secret", "secre"));
        Assert.False(RunnerRules.TokenMatches("secret", null));
        Assert.False(RunnerRules.TokenMatches("", ""));
    }

    public static TheoryData<WorkspaceSpec> BadSpecs => new()
    {
        Spec with { LinuxUid = 0 },
        Spec with { LinuxUid = 999 },
        Spec with { CpuLimit = 0 },
        Spec with { CpuLimit = double.NaN },
        Spec with { MemoryMb = 100 },
        Spec with { DeviceKey = "" },
        Spec with { DeviceKey = "a\nb" },
        Spec with { DeviceKey = "a\"b" },
        Spec with { GatewayBaseUrl = "file:///etc" },
        Spec with { GatewayBaseUrl = "hub" },
    };

    [Theory, MemberData(nameof(BadSpecs))]
    public void Bad_specs_are_refused(WorkspaceSpec spec) =>
        Assert.Equal("invalid", Assert.Throws<RunnerException>(() => RunnerRules.Check(spec)).Code);

    [Fact]
    public void Container_is_locked_down()
    {
        var c = WorkspaceContainer.Build("sara", Spec, Options, "sha256:a", 8);
        var h = c.HostConfig!;
        Assert.Equal("ah-ws-sara", c.Name);
        Assert.Equal("20001:20001", c.User);
        Assert.Equal(["/srv/agenthub/data/workspaces/sara/home:/home/dev"], h.Binds);
        Assert.Equal("ah-net-sara", h.NetworkMode);
        Assert.Equal(["ALL"], h.CapDrop);
        Assert.True(h.CapAdd is null or { Count: 0 });
        Assert.Equal(["no-new-privileges:true"], h.SecurityOpt);
        Assert.False(h.Privileged);
        Assert.Equal(3072L << 20, h.Memory);
        Assert.Equal((3072L + 512) << 20, h.MemorySwap);
        Assert.Equal(1_500_000_000, h.NanoCPUs);
        Assert.Equal(1024, h.PidsLimit);
        Assert.True(h.OomScoreAdj > 0);
        Assert.True(h.CPUShares < 1024);
        Assert.True(h.Init);
        Assert.Equal("rw,exec,nosuid,nodev,mode=1777,size=1024m", h.Tmpfs!["/tmp"]);
        Assert.Equal("10m", h.LogConfig!.Config!["max-size"]);
        Assert.True(h.PortBindings is null or { Count: 0 });
        Assert.Contains("AGENTHUB_GATEWAY_URL=http://hub:8080/gw", c.Env!);
    }

    [Fact]
    public void Device_key_is_nowhere_in_the_container_definition() =>
        Assert.DoesNotContain(Key, JsonSerializer.Serialize(WorkspaceContainer.Build("sara", Spec, Options, "sha256:a", 8)));

    [Fact]
    public void Cpu_limit_never_exceeds_the_host() =>
        Assert.Equal(2_000_000_000, WorkspaceContainer.Build("sara", Spec with { CpuLimit = 6 }, Options, "sha256:a", 2).HostConfig!.NanoCPUs);

    [Fact]
    public void Hash_is_stable_and_follows_every_input()
    {
        var hash = HashOf(Spec);
        Assert.Equal(hash, HashOf(Spec with { }));
        string[] others =
        [
            HashOf(Spec with { MemoryMb = 4096 }), HashOf(Spec with { CpuLimit = 2 }), HashOf(Spec with { DeviceKey = Key + "x" }),
            HashOf(Spec with { AllowOwnSubscription = true }), HashOf(Spec with { GatewayBaseUrl = "http://hub:8080/other" }),
            HashOf(Spec, image: "sha256:b"), HashOf(Spec, new RunnerOptions { HostWorkspacesDir = Options.HostWorkspacesDir, PidsLimit = 99 }),
        ];
        Assert.DoesNotContain(hash, others);
        Assert.Equal(others.Length, others.Distinct().Count());
    }

    [Fact]
    public void Key_file_is_private_and_owned_by_the_user()
    {
        using var reader = new TarReader(HomeFiles.Key(20001, Key));
        var folder = reader.GetNextEntry()!;
        var file = reader.GetNextEntry(copyData: true)!;
        Assert.Equal((".agenthub/", "700"), (folder.Name, Convert.ToString((int)folder.Mode, 8)));
        Assert.Equal((".agenthub/key", "600", 20001, 20001), (file.Name, Convert.ToString((int)file.Mode, 8), file.Uid, file.Gid));
        Assert.Equal(Key, new StreamReader(file.DataStream!).ReadToEnd());
        Assert.Null(reader.GetNextEntry());
    }

    [Fact]
    public void Subnets_skip_whatever_overlaps()
    {
        string[] used = ["172.17.0.0/16", "10.213.0.0/28", "10.213.0.32/27", "fd00::/64", "not a subnet"];
        Assert.Equal(["10.213.0.16/28", "10.213.0.64/28", "10.213.0.80/28"], SubnetAllocator.Free("10.213.0.0/16", 28, used).Take(3));
        Assert.Empty(SubnetAllocator.Free("10.213.0.0/16", 28, ["10.0.0.0/8"]));
        Assert.Equal(4096, SubnetAllocator.Free("10.213.0.0/16", 28, []).Count());
        Assert.Equal("255.255.255.240/28", SubnetAllocator.Free("255.255.255.0/24", 28, []).Last());
        Assert.Throws<ArgumentOutOfRangeException>(() => SubnetAllocator.Free("10.213.0.0/16", 30, []).First());
    }

    [Fact]
    public void Memory_admission_counts_real_use_plus_a_share_of_possible_growth()
    {
        // 16 GB server, 14 GB available, workspaces of 3 GB that use 400 MB each.
        static RunningMemory[] Idle(int n) => Enumerable.Repeat(new RunningMemory(3072, 400), n).ToArray();
        Assert.True(MemoryAdmission.Fits(14000 - 9 * 400, 3072, Idle(9), 1024, 0.25));
        Assert.False(MemoryAdmission.Fits(14000 - 11 * 400, 3072, Idle(11), 1024, 0.25));
        // Exactly at the reserve is allowed, one below is not.
        Assert.True(MemoryAdmission.Fits(4096, 3072, [], 1024, 0.25));
        Assert.False(MemoryAdmission.Fits(4095, 3072, [], 1024, 0.25));
        // Use above the limit (swap, cache) must not count as free room.
        Assert.False(MemoryAdmission.Fits(4095, 3072, [new RunningMemory(1000, 5000)], 1024, 1));
    }

    [Fact]
    public void Pairing_output_is_read_past_a_notice()
    {
        const string output = """
            A new version is available.
            {
              "id": "p1",
              "credential": "ABC",
              "scopes": ["orchestration:read"],
              "expiresAt": "2026-12-25T10:05:00.000Z",
              "pairUrl": "https://code.example.com/pair#token=ABC"
            }

            """;
        var result = PairingOutput.Parse(output)!;
        Assert.Equal("https://code.example.com/pair#token=ABC", result.PairUrl);
        Assert.Equal(new DateTime(2026, 12, 25, 10, 5, 0, DateTimeKind.Utc), result.ExpiresAtUtc);
    }

    [Theory]
    [InlineData("")]
    [InlineData("error")]
    [InlineData("{}")]
    [InlineData("{ broken }")]
    [InlineData("""{"pairUrl":"https://x/pair","expiresAt":"2026-12-25T10:05:00Z"}""")]
    [InlineData("""{"pairUrl":"javascript:alert(1)#token=a","expiresAt":"2026-12-25T10:05:00Z"}""")]
    [InlineData("""{"pairUrl":"https://x/pair#token=a","expiresAt":"soon"}""")]
    [InlineData("""{"pairUrl":"https://x/pair#token=a","expiresAt":5}""")]
    public void Unusable_pairing_output_is_null(string output) => Assert.Null(PairingOutput.Parse(output));

    [Fact]
    public void Proc_files_are_read()
    {
        string[] stat = ["cpu  100 0 100 700 100 0 0 0 0 0", "cpu0 50 0 50 350 50 0 0 0 0 0", "cpu1 50 0 50 350 50 0 0 0 0 0", "intr 5"];
        var before = HostProbe.ParseCpu(stat);
        Assert.Equal(new HostProbe.CpuTimes(200, 1000), before);
        Assert.Equal(2, HostProbe.CountCpus(stat));
        Assert.Equal(25, HostProbe.Percent(before, new HostProbe.CpuTimes(225, 1100)));
        Assert.Equal(0, HostProbe.Percent(before, before));
        Assert.Equal((3_906_250, 2048), HostProbe.ParseMemory(["MemTotal:       4000000000 kB", "MemFree: 1 kB", "MemAvailable:    2097152 kB"]));
    }
}
