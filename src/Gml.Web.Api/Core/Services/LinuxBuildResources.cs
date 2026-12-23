// Estimates CPU and memory available for launcher builds on Linux, accounting
// for limits imposed by the current cgroup and its ancestors.

namespace Gml.Web.Api.Core.Services;

internal static class LinuxBuildResources
{
    internal static LauncherBuildMetrics Read(double processors, string proc = "/proc")
    {
        var memory = ReadFile(Path.Combine(proc, "meminfo"));
        long? total = Field(memory, "MemTotal:") * 1024;
        long? available = Field(memory, "MemAvailable:") * 1024;
        var missingUsage = false;
        var membership = ReadFile(Path.Combine(proc, "self/cgroup")).Split('\n');
        var mounts = ReadFile(Path.Combine(proc, "self/mountinfo")).Split('\n');

        foreach (var (directory, unified, cpu, ram) in GetGroups(membership, mounts))
        {
            string FileValue(string name) => ReadFile(Path.Combine(directory, name));

            if (cpu)
            {
                var quota = unified
                    ? FileValue("cpu.max").Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    : [FileValue("cpu.cfs_quota_us"), FileValue("cpu.cfs_period_us")];
                if (quota.Length == 2 && Number(quota[0]) is > 0 and var limit &&
                    Number(quota[1]) is > 0 and var period)
                    processors = Math.Min(processors, (double)limit / period);
            }

            if (!ram) continue;
            var maximum = Number(FileValue(unified ? "memory.max" : "memory.limit_in_bytes"));
            // v1 uses a page-aligned LONG_MAX for an unlimited cgroup, v2 uses "max".
            if (maximum is null or >= (1L << 60)) continue;
            total = Min(total, maximum.Value);
            var usage = Number(FileValue(unified ? "memory.current" : "memory.usage_in_bytes"));
            if (usage == null)
            {
                missingUsage = true;
                available = Min(available, maximum.Value);
                continue;
            }
            var stats = FileValue("memory.stat");
            var inactive = (!unified ? Field(stats, "total_inactive_file") : null)
                ?? Field(stats, "inactive_file") ?? 0;
            var workingSet = Math.Max(0, usage.Value - inactive);
            available = Min(available, Math.Max(0, maximum.Value - workingSet));
        }

        // An upper bound can prove a shortage, but cannot prove there is enough memory.
        if (missingUsage && available >= LauncherBuildRequirements.RequiredMemoryBytes)
            available = null;

        return new LauncherBuildMetrics(processors, total, available, null, null,
            AvailableMemoryIsUpperBound: missingUsage && available.HasValue);
    }

    // Match each hierarchy to the process, including namespaced Docker mounts. Parent
    // limits also apply and their memory usage can include competing sibling groups.
    private static IEnumerable<(string Directory, bool Unified, bool Cpu, bool Ram)> GetGroups(
        string[] membership, string[] mounts)
    {
        foreach (var line in mounts)
        {
            var fields = line.Split(' ');
            if (fields.Length < 10 || fields[^3] is not ("cgroup" or "cgroup2")) continue;
            var unified = fields[^3] == "cgroup2";
            var controllers = fields[^1].Split(',');
            var cpu = unified || controllers.Contains("cpu");
            var ram = unified || controllers.Contains("memory");
            if (!cpu && !ram) continue;
            var mount = fields[4].Replace(@"\040", " ");
            var root = fields[3].Replace(@"\040", " ").TrimEnd('/');
            var group = membership.Select(entry => entry.Split(':', 3)).FirstOrDefault(parts =>
                parts.Length == 3 && (unified ? parts[1] == "" : parts[1].Split(',').Contains(cpu ? "cpu" : "memory")));
            if (group == null) continue;
            var path = group[2];
            if (path.StartsWith(root + "/", StringComparison.Ordinal)) path = path[root.Length..];
            else if (path == root || path.Split('/').Contains("..")) path = "/";

            var current = Path.Combine(mount, path.Trim('/'));
            while (current != mount)
            {
                yield return (current, unified, cpu, ram);
                current = Path.GetDirectoryName(current)!;
            }
            yield return (mount, unified, cpu, ram);
        }
    }

    private static long Min(long? value, long cap) => Math.Min(value ?? cap, cap);

    private static long? Field(string data, string key)
    {
        foreach (var line in data.Split('\n'))
        {
            if (!line.StartsWith(key + " ", StringComparison.Ordinal)) continue;
            return Number(line[key.Length..].TrimStart().Split(' ')[0]);
        }
        return null;
    }

    private static long? Number(string value) =>
        long.TryParse(value, out var number) && number >= 0 ? number : null;

    private static string ReadFile(string path)
    {
        try { return File.ReadAllText(path).Trim(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ""; }
    }
}
