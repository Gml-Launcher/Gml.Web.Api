// Measures free space for launcher builds and the NuGet cache to determine
// whether the two directories can be budgeted separately.

using System.Runtime.InteropServices;
using System.Text;

namespace Gml.Web.Api.Core.Services;

internal static class BuildDiskSpace
{
    internal static (long? Gml, long? Nuget, bool Separate) Read(string installationDirectory)
    {
        var packages = Environment.GetEnvironmentVariable("NUGET_PACKAGES");
        if (string.IsNullOrWhiteSpace(packages))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(home)) packages = Path.Combine(home, ".nuget", "packages");
        }

        return Combine(Probe(installationDirectory), Probe(packages));
    }

    internal static (long? Gml, long? Nuget, bool Separate) Combine(
        (ulong? Volume, long? Free) gml, (ulong? Volume, long? Free) nuget)
    {
        if (gml.Volume.HasValue && nuget.Volume.HasValue && gml.Volume != nuget.Volume)
            return (gml.Free, nuget.Free, true);

        // Without proof of separate volumes, budget both writes against the smaller reading.
        var free = gml.Free is long a && nuget.Free is long b ? Math.Min(a, b) : gml.Free ?? nuget.Free;
        return (free, null, false);
    }

    // NuGet's cache may not exist until the first restore. Never create it just to probe space.
    private static (ulong? Volume, long? Free) Probe(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return (null, null);
        try
        {
            var directory = new DirectoryInfo(path);
            while (directory != null && !directory.Exists) directory = directory.Parent;
            if (directory == null) return (null, null);
            path = directory.FullName;

            if (OperatingSystem.IsWindows())
            {
                var root = new StringBuilder(32768);
                ulong? id = GetVolumePathName(path, root, root.Capacity) &&
                    GetVolumeInformation(root.ToString(), 0, 0, out var serial, 0, 0, 0, 0) ? serial : null;
                return (id, GetDiskFreeSpaceEx(path, out var bytes, 0, 0) ? bytes : null);
            }

            var drive = new DriveInfo(path);
            var free = drive.AvailableFreeSpace;
            try
            {
                // OverlayFS can share its backing storage with a bind mount under a different device ID.
                if (OperatingSystem.IsLinux() && drive.DriveFormat is "overlay" or "overlayfs")
                    return (null, free);

                // Use the device ID so symlinks and bind mounts on one filesystem share a budget.
                if (OperatingSystem.IsLinux() && statx(-100, path, 0, 0x7ff, out var info) == 0)
                    return (info.Device, free);
                if (OperatingSystem.IsMacOS() && stat(path, out var mac) == 0)
                    return (mac.MacDevice, free);
            }
            catch (EntryPointNotFoundException) { }
            return (null, free);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return (null, null);
        }
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct FileStatus
    {
        [FieldOffset(136)] public ulong Device; // Linux statx stx_dev_major and stx_dev_minor
        [FieldOffset(0)] public uint MacDevice; // Darwin stat st_dev
    }

    [DllImport("libc")]
    private static extern int statx(int dirfd, string path, int flags, uint mask, out FileStatus status);

    [DllImport("libSystem.dylib")]
    private static extern int stat(string path, out FileStatus status);

    [DllImport("kernel32", CharSet = CharSet.Unicode)]
    private static extern bool GetVolumePathName(string path, StringBuilder root, int size);

    [DllImport("kernel32", CharSet = CharSet.Unicode)]
    private static extern bool GetVolumeInformation(string root, nint name, int nameLength, out uint serial,
        nint maxComponent, nint flags, nint fileSystem, int fileSystemLength);

    [DllImport("kernel32", CharSet = CharSet.Unicode)]
    private static extern bool GetDiskFreeSpaceEx(string path, out long available, nint total, nint free);
}
