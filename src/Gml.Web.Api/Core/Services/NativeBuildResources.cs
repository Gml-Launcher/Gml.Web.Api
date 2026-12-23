// Uses Windows and macOS system APIs to estimate CPU and memory available
// for launcher builds.

using System.Runtime.InteropServices;

namespace Gml.Web.Api.Core.Services;

internal static class NativeBuildResources
{
    internal static LauncherBuildMetrics Read()
    {
        long? total = null, available = null;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
                if (GlobalMemoryStatusEx(ref status))
                {
                    total = status.TotalPhysical;
                    available = status.AvailablePhysical;
                }
            }
            else if (OperatingSystem.IsMacOS())
            {
                nuint size = sizeof(long);
                if (sysctlbyname("hw.memsize", out var bytes, ref size, 0, 0) == 0) total = bytes;

                const int hostVmInfo64 = 4;
                var count = Marshal.SizeOf<VmStatistics>() / sizeof(int);
                if (host_statistics64(Host.Value, hostVmInfo64, out var pages, ref count) == 0)
                    available = ((long)pages.Free + pages.Inactive) * Environment.SystemPageSize;
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // Keep any successfully read fields on unsupported OS versions.
        }
        return new LauncherBuildMetrics(Environment.ProcessorCount, total, available, null, null);
    }

    [StructLayout(LayoutKind.Explicit, Size = 64)]
    private struct MemoryStatus
    {
        [FieldOffset(0)] public uint Length;
        [FieldOffset(8)] public long TotalPhysical;
        [FieldOffset(16)] public long AvailablePhysical;
    }

    [DllImport("kernel32")]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    // Only the first three counters of Darwin's vm_statistics64_data_t are needed.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct VmStatistics
    {
        [FieldOffset(0)] public uint Free;
        [FieldOffset(8)] public uint Inactive;
    }

    private static readonly Lazy<uint> Host = new(mach_host_self);

    [DllImport("libSystem.dylib")]
    private static extern uint mach_host_self();

    [DllImport("libSystem.dylib")]
    private static extern int host_statistics64(uint host, int flavor, out VmStatistics stats, ref int count);

    [DllImport("libSystem.dylib")]
    private static extern int sysctlbyname(string name, out long value, ref nuint size, nint newValue, nuint newSize);
}
