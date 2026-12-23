// Compares available server resources with the recommended thresholds for
// launcher builds and identifies which shortages to show in the warning.

namespace Gml.Web.Api.Core.Services;

public sealed record LauncherBuildMetrics(
    double? CpuCores,
    long? TotalMemoryBytes,
    long? AvailableMemoryBytes,
    long? FreeDiskBytes,
    long? NugetFreeDiskBytes,
    bool AvailableMemoryIsUpperBound = false);

public sealed record LauncherBuildRequirements(
    bool ShouldWarn,
    LauncherBuildMetrics Metrics,
    LauncherBuildMetrics Thresholds,
    List<string> Reasons)
{
    private const long GiB = 1024L * 1024 * 1024;

    internal const long RequiredMemoryBytes = 7 * GiB / 2;

    internal static LauncherBuildRequirements Read(string installationDirectory)
    {
        var resources = OperatingSystem.IsLinux()
            ? LinuxBuildResources.Read(Environment.ProcessorCount)
            : NativeBuildResources.Read();
        var (gml, nuget, separate) = BuildDiskSpace.Read(installationDirectory);
        return Evaluate(resources with { FreeDiskBytes = gml, NugetFreeDiskBytes = nuget }, separate);
    }

    internal static LauncherBuildRequirements Evaluate(LauncherBuildMetrics metrics, bool separate)
    {
        var thresholds = new LauncherBuildMetrics(2, null, RequiredMemoryBytes,
            separate ? 3 * GiB : 8 * GiB, separate ? 5 * GiB : null);

        // A lifted comparison with an unknown metric or an inapplicable threshold is false.
        var reasons = new List<string>();
        if (metrics.CpuCores < thresholds.CpuCores) reasons.Add("cpuCores");
        if (metrics.AvailableMemoryBytes < thresholds.AvailableMemoryBytes) reasons.Add("availableMemoryBytes");
        if (metrics.FreeDiskBytes < thresholds.FreeDiskBytes) reasons.Add("freeDiskBytes");
        if (metrics.NugetFreeDiskBytes < thresholds.NugetFreeDiskBytes) reasons.Add("nugetFreeDiskBytes");
        return new LauncherBuildRequirements(reasons.Count != 0, metrics, thresholds, reasons);
    }
}
