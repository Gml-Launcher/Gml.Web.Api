// Verifies when to warn about insufficient resources for launcher builds,
// covering threshold boundaries, shared and separate volumes, and cgroup limits.

using Gml.Web.Api.Core.Services;

namespace Gml.WebApi.Tests;

public class BuildRequirementsTests
{
    private const long GiB = 1L << 30;
    private static readonly LauncherBuildMetrics Enough = new(2, 4 * GiB, 7 * GiB / 2, 8 * GiB, null);

    [Test]
    public void ThresholdsAreInclusiveAndUnknownMetricsAreIgnored()
    {
        var result = LauncherBuildRequirements.Evaluate(Enough, false);
        Assert.That(result.ShouldWarn, Is.False);
        Assert.That(result.Thresholds, Is.EqualTo(Enough with { TotalMemoryBytes = null }));
        Assert.That(result.Reasons, Is.Empty);

        Assert.That(LauncherBuildRequirements.Evaluate(Enough with { TotalMemoryBytes = 7 * GiB / 2 }, false).ShouldWarn, Is.False);

        var unknown = new LauncherBuildMetrics(null, null, null, null, null);
        Assert.That(LauncherBuildRequirements.Evaluate(unknown, true).ShouldWarn, Is.False);
    }

    [Test]
    public void OnlyBelowThresholdValuesAreReported()
    {
        var metrics = new LauncherBuildMetrics(1.99, 4 * GiB - 1, 7 * GiB / 2 - 1, 8 * GiB - 1, null);
        var result = LauncherBuildRequirements.Evaluate(metrics, false);
        Assert.That(result.ShouldWarn, Is.True);
        Assert.That(result.Reasons, Is.EquivalentTo(new[]
            { "cpuCores", "availableMemoryBytes", "freeDiskBytes" }));
    }

    [TestCase(null, null, 6, 6, 6)]
    [TestCase(1, null, 9, 6, 6)]
    [TestCase(null, 2, 6, null, 6)]
    [TestCase(1, 1, 6, 7, 6)]
    public void SharedOrUnidentifiedVolumesUseCombinedBudget(int? first, int? second,
        int? gmlSpace, int? nugetSpace, int expected)
    {
        var (gml, nuget, separate) = BuildDiskSpace.Combine(
            ((ulong?)first, gmlSpace * GiB), ((ulong?)second, nugetSpace * GiB));
        Assert.That(separate, Is.False);
        Assert.That(gml, Is.EqualTo(expected * GiB));
        Assert.That(nuget, Is.Null);
        var result = LauncherBuildRequirements.Evaluate(Enough with { FreeDiskBytes = gml }, separate);
        Assert.That(result.Reasons, Is.EqualTo(new[] { "freeDiskBytes" }));
    }

    [Test]
    public void SeparateVolumesHaveIndependentBudgets()
    {
        var (gml, nuget, separate) = BuildDiskSpace.Combine((1, 3 * GiB), (2, 5 * GiB));
        Assert.That(separate, Is.True);
        var enough = Enough with { FreeDiskBytes = gml, NugetFreeDiskBytes = nuget };
        Assert.That(LauncherBuildRequirements.Evaluate(enough, true).ShouldWarn, Is.False);
        var low = enough with { NugetFreeDiskBytes = 5 * GiB - 1 };
        Assert.That(LauncherBuildRequirements.Evaluate(low, true).Reasons, Is.EqualTo(new[] { "nugetFreeDiskBytes" }));
        low = enough with { FreeDiskBytes = 3 * GiB - 1 };
        Assert.That(LauncherBuildRequirements.Evaluate(low, true).Reasons, Is.EqualTo(new[] { "freeDiskBytes" }));
    }

    [Test]
    public void V2AppliesParentQuotaAndSubtractsWorkingSet()
    {
        using var proc = new ProcFixture();
        proc.Write("self/cgroup", "0::/parent/child");
        proc.Write("self/mountinfo", $"1 0 0:1 / {proc.Path}/unified rw - cgroup2 cgroup rw");
        proc.Write("unified/parent/child/cpu.max", "200000 100000");
        proc.Write("unified/parent/child/memory.max", "max");
        proc.Write("unified/parent/cpu.max", "150000 100000");
        proc.Write("unified/parent/memory.max", (4 * GiB).ToString());
        proc.Write("unified/parent/memory.current", (2 * GiB).ToString());
        proc.Write("unified/parent/memory.stat", $"inactive_file {GiB}");

        var result = LinuxBuildResources.Read(8, proc.Path);
        Assert.That(result.CpuCores, Is.EqualTo(1.5));
        Assert.That(result.TotalMemoryBytes, Is.EqualTo(4 * GiB));
        Assert.That(result.AvailableMemoryBytes, Is.EqualTo(3 * GiB));

        proc.Write("unified/parent/memory.current", "");
        Assert.That(LinuxBuildResources.Read(8, proc.Path).AvailableMemoryBytes, Is.Null);
    }

    [TestCase(1, 4, 0, 1)]
    [TestCase(5, 2, 0, 2)]
    [TestCase(5, 4, 5, 3)]
    public void MissingUsagePreservesProvenShortage(int hostFree, int childLimit, int parentUsage, int expected)
    {
        using var proc = new ProcFixture();
        proc.Write("meminfo", $"MemAvailable: {hostFree * GiB / 1024} kB");
        proc.Write("self/cgroup", "0::/child");
        proc.Write("self/mountinfo", $"1 0 0:1 / {proc.Path}/unified rw - cgroup2 cgroup rw");
        proc.Write("unified/child/memory.max", (childLimit * GiB).ToString());
        proc.Write("unified/memory.max", (8 * GiB).ToString());
        proc.Write("unified/memory.current", (parentUsage * GiB).ToString());

        var metrics = LinuxBuildResources.Read(8, proc.Path);
        Assert.That(metrics.AvailableMemoryBytes, Is.EqualTo(expected * GiB));
        Assert.That(metrics.AvailableMemoryIsUpperBound, Is.True);
        Assert.That(LauncherBuildRequirements.Evaluate(metrics, false).Reasons,
            Is.EqualTo(new[] { "availableMemoryBytes" }));
    }

    [Test]
    public void V1UsesMountedRootAndCapsAvailableAtHostMemory()
    {
        using var proc = new ProcFixture();
        proc.Write("self/cgroup", "1:cpu,cpuacct:/docker/app\n2:memory:/docker/app");
        proc.Write("self/mountinfo", $"1 0 0:1 /docker/app {proc.Path}/cpu rw - cgroup cgroup rw,cpu,cpuacct\n" +
            $"2 0 0:2 /docker/app {proc.Path}/ram rw - cgroup cgroup rw,memory");
        proc.Write("cpu/cpu.cfs_quota_us", "50000");
        proc.Write("cpu/cpu.cfs_period_us", "100000");
        proc.Write("ram/memory.limit_in_bytes", (7 * GiB).ToString());
        proc.Write("ram/memory.usage_in_bytes", (4 * GiB).ToString());
        proc.Write("ram/memory.stat", $"inactive_file 0\ntotal_inactive_file {3 * GiB}");
        var result = LinuxBuildResources.Read(8, proc.Path);
        Assert.That(result.CpuCores, Is.EqualTo(0.5));
        Assert.That(result.TotalMemoryBytes, Is.EqualTo(7 * GiB));
        Assert.That(result.AvailableMemoryBytes, Is.EqualTo(5 * GiB));

        proc.Write("cpu/cpu.cfs_quota_us", "-1");
        proc.Write("ram/memory.limit_in_bytes", "9223372036854771712");
        result = LinuxBuildResources.Read(8, proc.Path);
        Assert.That(result.CpuCores, Is.EqualTo(8));
        Assert.That(result.TotalMemoryBytes, Is.EqualTo(8 * GiB));
        Assert.That(result.AvailableMemoryBytes, Is.EqualTo(5 * GiB));
    }

    private sealed class ProcFixture : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory().FullName;

        public ProcFixture() => Write("meminfo", "MemTotal:    8388608 kB\nMemAvailable: 5242880 kB");

        public void Write(string file, string value)
        {
            var name = System.IO.Path.Combine(Path, file);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(name)!);
            File.WriteAllText(name, value);
        }

        public void Dispose() => Directory.Delete(Path, true);
    }
}
